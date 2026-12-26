using OnaPlotter.Models;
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
    /// <code>("ALPHA", 780, 5.4, " - Crossing, give way", nm) -> "ALPHA: CPA 0.42nm T -5′ - Crossing, give way"
    /// ("ALPHA", 20, -0.2, "", nm)                       -> "ALPHA: CPA 0.01nm passing"</code></summary>
    public static string Message(string name, double cpaMeters, double tcpaMin, string colregsSuffix, UnitSystem units)
        => tcpaMin < 0
            ? $"{name}: CPA {units.Distance.Text(cpaMeters, 2)}{units.Distance.Symbol} passing{colregsSuffix}"
            : $"{name}: CPA {units.Distance.Text(cpaMeters, 2)}{units.Distance.Symbol} T -{tcpaMin:F0}′{colregsSuffix}";

    /// <summary>
    /// COLREGS classification + own role for the banner, e.g.
    /// <c>" - Crossing, give way"</c>, or <c>""</c> when own ship or the
    /// target lacks position / course / speed or the encounter resolves
    /// into no rule. The helm reads the banner exactly when a decision is
    /// needed, and the hint shaves seconds off the "who turns?" lookup
    /// that otherwise lives in the AIS popup. Indeterminate cases skip the
    /// suffix so a parallel-course encounter doesn't get a misleading
    /// "Indeterminate" appended.
    /// </summary>
    /// <param name="ctx">Own-ship data and the helm's own vessel type.</param>
    /// <param name="target">Target course, speed and ship type.</param>
    /// <param name="targetLatitude">Target position now (dead-reckoned).</param>
    /// <param name="targetLongitude">Target position now (dead-reckoned).</param>
    public static string ColregsSuffix(AlarmEvaluationContext ctx, AisVessel target,
        double targetLatitude, double targetLongitude)
    {
        var data = ctx.Data;
        // True-north COG: AIS target COG is true, so own COG must be too;
        // no "who gives way" from an uncorrected magnetic course.
        if (data.Latitude is not { } ownLat || data.Longitude is not { } ownLon
            || data.CourseOverGroundTrueStrictLastKnown is not { } ownCog
            || data.SpeedOverGroundLastKnown is not { } ownSog
            || target.CourseOverGround is not { } tgtCog
            || target.SpeedOverGround is not { } tgtSog)
            return "";
        // Own + target propulsion category feed Rule 18 priority ("power
        // gives way to sail") the same way the AIS popup does. Own type is
        // the helm's setting ('sail' default / 'power'); target type
        // derives from design.aisShipType.
        var ownType = ctx.Settings.OwnVesselType == "sail"
            ? Colregs.VesselType.Sail
            : Colregs.VesselType.Power;
        var colregs = Colregs.Classify(
            ownLat, ownLon, ownCog, ownSog,
            targetLatitude, targetLongitude, tgtCog, tgtSog,
            ownType, Colregs.FromAisShipType(target.ShipType));
        string? category = Colregs.ShortLabel(colregs.Category);
        string? role = Colregs.RoleLabel(colregs.Role);
        if (category is not null && role is not null) return $" - {category}, {role}";
        if (category is not null) return $" - {category}";
        return "";
    }
}
