namespace OnaPlotter.Utilities;

/// <summary>
/// Shared limits + clamp logic for the chart-upscale (overzoom)
/// feature. Single source of truth so the Settings slider and the
/// setting bound the same way.
///
/// <para>The feature lets the helm zoom past a chart's native max
/// by GPU-upscaling tiles at the native cap. <c>+2</c> levels (4x
/// upscale) is the sweet spot per the design review: pixelated but
/// still readable for "is that rock close?" close-quarters work.
/// <c>+3</c> (8x) crosses into mush. <c>0</c> disables upscaling
/// even when the master flag is on, which is the path tests rely
/// on for the no-op case.</para>
/// </summary>
public static class ChartUpscale
{
    /// <summary>Lowest levels value. <c>0</c> means "no upscaling"
    /// even when the master flag is on; useful for A/B comparison.</summary>
    public const int MinLevels = 0;

    /// <summary>Highest levels value. <c>5</c> = 32x upscale. Visibly
    /// pixelated above <c>3</c> (8x); past that you're really just
    /// asking the GPU to interpolate further. <c>2</c> stays
    /// the recommended default for general use; <c>3-5</c> is here
    /// for helms doing harbour-detail / pilotage who want to drill
    /// into a chart well past its native max.</summary>
    public const int MaxLevels = 5;

    /// <summary>Default levels when the feature is enabled.</summary>
    public const int DefaultLevels = 2;

    /// <summary>Native top of the OSM / OpenSeaMap tile pyramids.</summary>
    public const int NativeMaxZoom = 19;

    /// <summary>Viewport cap for the chart. Must be at least the
    /// native cap plus <see cref="MaxLevels"/>, otherwise the chart clamps
    /// the helm before the upscale band is reachable and the per-layer
    /// overzoom has nothing to show.</summary>
    public const int MapMaxZoom = NativeMaxZoom + MaxLevels;

    /// <summary>Clamp a levels value to the supported range. Used by
    /// the Settings setter as belt-and-suspenders against future
    /// callers / corrupted localStorage values.</summary>
    public static int ClampLevels(int value) =>
        Math.Clamp(value, MinLevels, MaxLevels);

    /// <summary>Resolve the effective overzoom levels given the
    /// master flag + the configured levels. Returns 0 when the
    /// master flag is off, otherwise the clamped level. Named so
    /// the call site reads as one resolution step (the chart-level
    /// AllowUpscale opt-out is a separate concern wrapped at the
    /// caller).</summary>
    public static int Effective(bool enabled, int levels) =>
        enabled ? ClampLevels(levels) : 0;
}
