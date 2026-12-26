using System.Globalization;

namespace OnaPlotter.Utilities;

/// <summary>A number as the helm reads it, with its unit: rounded once, where
/// the reading is taken, and converted no more. Two readings that look the same
/// are equal, so a change too small to read is none.</summary>
/// <param name="Value">The number, in <paramref name="Unit"/>.</param>
/// <param name="Unit">What stands beside it.</param>
/// <param name="Decimals">The decimals it is written with.</param>
public readonly record struct Figure(double Value, Unit Unit, int Decimals)
{
    /// <summary><paramref name="value"/> of the unit <paramref name="from"/> as
    /// it reads in <paramref name="shown"/>; null for none and for what is no
    /// finite number.
    /// <code>(0.027, nm, km, 2) -> 0.05 km</code></summary>
    public static Figure? Of(double? value, Unit from, Unit shown, int decimals) =>
        value is double v && double.IsFinite(v)
            ? new(Math.Round(from.To(shown, v), decimals, MidpointRounding.AwayFromZero), shown, decimals)
            : null;

    /// <summary>The number alone: "0.30".</summary>
    public string Number => Value.ToString("F" + Decimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
}
