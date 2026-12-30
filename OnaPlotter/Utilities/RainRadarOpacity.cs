namespace OnaPlotter.Utilities;

/// <summary>
/// The range of the rain radar's opacity: whole percentages on the slider,
/// fractions in the setting and on the chart. The floor keeps a radar that is
/// on from looking off, the ceiling keeps the chart to be seen through it.
/// </summary>
public static class RainRadarOpacity
{
    public const int MinPercent = 5;
    public const int MaxPercent = 95;

    public const double MinFraction = MinPercent / 100.0;
    public const double MaxFraction = MaxPercent / 100.0;
    /// <summary>While none is stored.</summary>
    public const double DefaultFraction = 0.5;

    public static double ClampFraction(double fraction) => Math.Clamp(fraction, MinFraction, MaxFraction);

    /// <summary>The percent of the slider as a fraction in range.</summary>
    public static double PercentToFraction(int percent) => ClampFraction(percent / 100.0);

    /// <summary>The fraction as the nearest percent of the slider's range.</summary>
    public static int FractionToPercent(double fraction) => (int)Math.Round(ClampFraction(fraction) * 100);
}
