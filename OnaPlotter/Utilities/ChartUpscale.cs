namespace OnaPlotter.Utilities;

/// <summary>
/// Overzoom: past a chart's native maximum the tiles of that zoom are
/// stretched, twice as far with each level. The limits and the clamping, the
/// same for the Settings slider and the stored setting.
/// </summary>
public static class ChartUpscale
{
    /// <summary>No upscaling, even with the feature enabled.</summary>
    public const int MinLevels = 0;

    /// <summary>A 32x stretch. Blocky past 3, but harbour pilotage drills
    /// far into a chart.</summary>
    public const int MaxLevels = 5;

    /// <summary>The levels of a helm who chose none: at 4x a chart is
    /// pixelated but still readable.</summary>
    public const int DefaultLevels = 2;

    /// <summary>Native top of the OSM / OpenSeaMap tile pyramids.</summary>
    public const int NativeMaxZoom = 19;

    /// <summary>Viewport cap for the chart. Must be at least the
    /// native cap plus <see cref="MaxLevels"/>, otherwise the chart clamps
    /// the helm before the upscale band is reachable and the per-layer
    /// overzoom has nothing to show.</summary>
    public const int MapMaxZoom = NativeMaxZoom + MaxLevels;

    /// <summary>Clamp a levels value to the supported range.</summary>
    public static int ClampLevels(int value) =>
        Math.Clamp(value, MinLevels, MaxLevels);

    /// <summary>The levels in force: 0 with the feature off. A chart's own
    /// <c>AllowUpscale</c> is the caller's to heed.</summary>
    public static int Effective(bool enabled, int levels) =>
        enabled ? ClampLevels(levels) : 0;
}
