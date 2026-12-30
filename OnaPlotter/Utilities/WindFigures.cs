namespace OnaPlotter.Utilities;

/// <summary>What the Wind page makes of the figures over its window: which
/// stand out. The limits are relative to the mean wind, with a floor for a
/// light air, where a few knots are a large share of it and yet nothing to
/// act on.</summary>
public static class WindFigures
{
    /// <summary>A peak this far above the mean is worth a warning.</summary>
    public static bool GustIsHigh(double gustKn, double meanKn) => gustKn > Math.Max(2, meanKn * 0.4);

    /// <summary>A standard deviation this large is worth a warning.</summary>
    public static bool VariabilityIsHigh(double sigmaKn, double meanKn) => sigmaKn > Math.Max(2.5, meanKn * 0.3);
}

/// <summary>Which way the wind turns: veering is clockwise.</summary>
public enum ShiftDirection { Steady, Veering, Backing }

/// <summary>How fast the wind turns; a steady one is weak.</summary>
public enum ShiftStrength { Weak, Mid, Strong }

/// <summary>A rate of wind shift, graded.</summary>
public readonly record struct ShiftTrend(ShiftDirection Direction, ShiftStrength Strength)
{
    // Degrees per minute: below the first, the figure is scatter.
    private const double SteadyBelow = 0.5;
    private const double MidFrom = 1;
    private const double StrongFrom = 3;

    /// <param name="degPerMin">Positive is clockwise.</param>
    public static ShiftTrend From(double degPerMin)
    {
        double rate = Math.Abs(degPerMin);
        var direction = rate < SteadyBelow ? ShiftDirection.Steady
            : degPerMin > 0 ? ShiftDirection.Veering : ShiftDirection.Backing;
        var strength = rate >= StrongFrom ? ShiftStrength.Strong
            : rate >= MidFrom ? ShiftStrength.Mid : ShiftStrength.Weak;
        return new ShiftTrend(direction, strength);
    }
}
