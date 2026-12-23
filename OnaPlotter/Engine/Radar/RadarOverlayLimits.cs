namespace OnaPlotter.Engine.Radar;

/// <summary>
/// Bounds the radar overlay applies to server-supplied geometry
/// before a radar layer (the JS canvas, the GL picture) allocates memory for it. A hostile or buggy SK
/// plugin could otherwise return absurd <c>spokesPerRevolution</c> /
/// <c>maxSpokeLength</c> values and the JS layer would obediently
/// allocate for them; on a phone helm that either crashes the tab or
/// drags the whole page down. <c>radarPaint.js</c> keeps one
/// <c>(maxLen / 2)</c> square ImageData plus a 4-byte spoke stamp per
/// pixel (2 MB at maxLen 1024, 32 MB at the 4096 cap); its memory does
/// not depend on the spoke count.
/// The numbers here are well above the largest real-world radar
/// (typical recreational unit ships at 2048/1024).
/// <para>There are no geometry defaults: an overlay starts only once
/// the radar's capabilities report a real geometry.</para>
/// </summary>
public static class RadarOverlayLimits
{
    public const int MinSpokesPerRevolution = 64;
    public const int MaxSpokesPerRevolution = 8192;
    public const int MinSpokeLength = 64;
    public const int MaxSpokeLength = 4096;

    /// <summary>Canvas radius in metres handed to a starting overlay
    /// while the radar's range control is still unknown. Only sizes the
    /// canvas until a range is known. Picked low enough to be
    /// useful at harbour scale rather than a guess at the open-water
    /// default.</summary>
    public const int DefaultRangeMetres = 1000;

    /// <summary>Clamp <paramref name="value"/> into the spokes-per-rev
    /// envelope.</summary>
    public static int ClampSpokesPerRevolution(int value) =>
        System.Math.Clamp(value, MinSpokesPerRevolution, MaxSpokesPerRevolution);

    /// <summary>Clamp <paramref name="value"/> into the max-spoke-length
    /// envelope.</summary>
    public static int ClampSpokeLength(int value) =>
        System.Math.Clamp(value, MinSpokeLength, MaxSpokeLength);
}
