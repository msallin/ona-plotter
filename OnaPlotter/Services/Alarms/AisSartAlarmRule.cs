using OnaPlotter.Models;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// SART / MOB / EPIRB: fires the moment an AIS target with a
/// distress-transmitter MMSI appears on the net. Doesn't care about
/// distance, heading, CPA, buddy status, or whether it has a GPS fix
/// yet - the beacon's existence IS the alarm. Cannot be snoozed (life-safety). Auto-clears when
/// the target drops off AIS (beacon switched off or out of range).
///
/// <para>MMSI ranges (ITU-R M.585-9):
/// 970xxxxxx = SART, 972xxxxxx = MOB, 974xxxxxx = EPIRB.</para>
///
/// <para>Priority 50 puts it above SHALLOW (100). A Man-Overboard
/// beacon in range is more urgent than almost any other condition
/// the boat can see, because someone's life depends on the response.
/// If the boat is also aground (SHALLOW), both alarms stack.</para>
/// </summary>
public sealed class AisSartAlarmRule : IAlarmRule
{
    public AlarmRuleId Id => AlarmRuleId.Sart;
    public int Priority => 50;
    public bool AutoClear => true;

    public AlarmInfo? Check(AlarmEvaluationContext ctx)
    {
        // First pass: classify every vessel; emit alarm on the
        // closest distress beacon (there's usually one, but if two
        // SARTs are broadcasting we should show the nearer).
        AisVessel? nearest = null;
        var nearestCategory = BeaconKind.None;
        double nearestMeters = double.MaxValue;

        foreach (var v in ctx.Vessels)
        {
            var category = AisSart.CategoryFromAny(v.Mmsi, v.Context);
            if (category == BeaconKind.None) continue;

            double meters = DistanceMeters(ctx.Data, v);
            // `nearest is null` covers the case where we don't have
            // own-boat position yet: meters is MaxValue for every
            // vessel, so the plain `<` check would never update the
            // pick. First beacon wins then; whichever shows next.
            if (nearest is null || meters < nearestMeters)
            {
                nearestMeters = meters;
                nearest = v;
                nearestCategory = category;
            }
        }

        if (nearest is null) return null;

        string name = nearest.Name ?? nearest.Mmsi ?? "beacon";
        string distStr = double.IsFinite(nearestMeters) && nearestMeters < double.MaxValue
            ? $" {ctx.Units.Distance.Text(nearestMeters, 2)}{ctx.Units.Distance.Symbol}"
            : nearest.Latitude is null || nearest.Longitude is null ? ", no position yet" : "";

        return new AlarmInfo(
            RuleId: Id,
            Title: AisSart.Name(nearestCategory),
            Message: $"{name}{distStr}",
            Severity: AlarmSeverity.Danger,
            TargetKey: nearest.Context,
            TargetLabel: name,
            Snoozeable: false,                   // life-safety: no snooze
            TimeToEventMinutes: 0);              // a beacon is live, not pending
    }

    /// <summary>Great-circle distance, short way round the dateline: a
    /// beacon on a Pacific passage must not read as half the globe away. Returns
    /// <c>double.MaxValue</c> when either side lacks a position so the
    /// caller can still pick a target.</summary>
    private static double DistanceMeters(NavigationData own, AisVessel v)
        => own.Latitude is double ownLat && own.Longitude is double ownLon
            && v.Latitude is double vLat && v.Longitude is double vLon
            ? GeoMath.HaversineMeters(ownLat, ownLon, vLat, vLon)
            : double.MaxValue;
}
