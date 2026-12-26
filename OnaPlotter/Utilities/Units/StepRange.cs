namespace OnaPlotter.Utilities;

/// <summary>What the arrow keys do in a field for a value with a unit: round
/// numbers of the unit it is shown in.</summary>
public readonly record struct StepRange(double Min, double Max, double Step)
{
    /// <summary>A range given in <paramref name="stored"/> for a field in
    /// <paramref name="shown"/>: as it is in its own unit, else the 1, 2 or 5
    /// nearest to the step, and ends inside the range that are multiples of it.
    /// <code>5 to 1000 m by 5, in feet -> 20 to 3280 by 20</code></summary>
    public static StepRange Of(Unit stored, Unit shown, double min, double max, double step)
    {
        if (stored == shown) return new(min, max, step);
        double round = Round(stored.To(shown, step));
        return new(Math.Ceiling(stored.To(shown, min) / round) * round,
            Math.Floor(stored.To(shown, max) / round) * round, round);
    }

    /// <summary>The next step above or below <paramref name="value"/>, which
    /// may lie between two, or outside.
    /// <code>0 to 160 by 2: 9.84 up -> 10, 9.84 down -> 8, 200 up -> 200</code></summary>
    public double Next(double value, int direction)
    {
        if (direction > 0 ? value >= Max : value <= Min) return value;
        // A value that is a step but for its last bits counts as one.
        double steps = (value - Min) / Step;
        double next = direction > 0 ? Math.Floor(steps + 1e-6) + 1 : Math.Ceiling(steps - 1e-6) - 1;
        return Math.Clamp(Math.Round(Min + next * Step, 6), Min, Max);
    }

    // The limits between 1, 2, 5 and 10 are their geometric means.
    private static double Round(double step)
    {
        double power = Math.Pow(10, Math.Floor(Math.Log10(step)));
        return power * ((step / power) switch
        {
            < 1.4142 => 1,
            < 3.1623 => 2,
            < 7.0711 => 5,
            _ => 10,
        });
    }
}
