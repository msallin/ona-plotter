using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// Banner text of a CPA alarm, shared by the local
/// <see cref="CpaAlarmRule"/> and <see cref="CollisionAlertsAlarmRule"/>
/// (the server plugin's alarms) so the helm reads one format whichever
/// source raised it.
/// </summary>
internal static class CpaAlarmFormat
{
    /// <summary>Compact countdown format matching the on-chart CPA chip:
    /// prime glyph for minutes, signed leading dash so it reads as
    /// "time-minus-N" rather than "T plus N". Helm reads CPA distance +
    /// time-to-encounter as one phrase.
    /// A closest approach already behind (an alarm held a little past it)
    /// reads "passing" instead of a countdown.
    /// <code>("ALPHA", 780, 5.4, " - Head-on, Give way", nm) -> "ALPHA: CPA 0.42nm T -5′ - Head-on, Give way"
    /// ("ALPHA", 20, -0.2, "", nm)                      -> "ALPHA: CPA 0.01nm passing"</code></summary>
    public static string Message(string name, double cpaMeters, double tcpaMin, string colregsSuffix, UnitSystem units)
        => tcpaMin < 0
            ? $"{name}: CPA {units.Distance.Text(cpaMeters, 2)}{units.Distance.Symbol} passing{colregsSuffix}"
            : $"{name}: CPA {units.Distance.Text(cpaMeters, 2)}{units.Distance.Symbol} T -{tcpaMin:F0}′{colregsSuffix}";

    /// <summary>COLREGS category and own duty for the banner, which the helm
    /// reads exactly when a decision is needed.
    /// <code>crossing from starboard, give way -> " - Crossing (S), Give way"
    /// crossing from port, no duty        -> " - Crossing (P)"
    /// null                               -> ""</code></summary>
    public static string ColregsSuffix(Colregs.Result? colregs)
    {
        if (colregs is not { } r) return "";
        string label = $" - {Colregs.ShortLabel(r.Category)}";
        return Colregs.RoleLabel(r.Role) is { } role ? $"{label}, {role}" : label;
    }
}
