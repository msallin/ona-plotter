using OnaPlotter.Models;
using OnaPlotter.Services.Map;
using OnaPlotter.Utilities;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// SART / MOB / EPIRB: fires the moment an AIS target with a
/// distress-transmitter MMSI appears on the net, once for each. Doesn't
/// care about distance, heading, CPA, buddy status, or whether it has a
/// GPS fix yet - the beacon's existence IS the alarm. Cannot be snoozed
/// (life-safety). Auto-clears when the target drops off AIS (beacon
/// switched off or out of range).
///
/// <para>MMSI ranges (ITU-R M.585-9):
/// 970xxxxxx = SART, 972xxxxxx = MOB, 974xxxxxx = EPIRB.</para>
/// </summary>
public sealed class AisSartAlarmRule : IAlarmRule
{
    public AlarmRuleId Id => AlarmRuleId.Sart;
    public int Priority => AlarmPriorities.Sart;
    public bool AutoClear => true;

    /// <summary>Every beacon on the air, each an alarm of its own: a second
    /// person in the water must sound beside the first, near or far.</summary>
    public IEnumerable<AlarmInfo> CheckMany(AlarmEvaluationContext ctx)
    {
        foreach (var v in ctx.Vessels)
        {
            if (v.IsDistressBeacon) yield return Build(v, ctx);
        }
    }

    private AlarmInfo Build(AisVessel beacon, in AlarmEvaluationContext ctx)
    {
        string name = AisVesselPresentation.NameOf(beacon) ?? "beacon";
        string distance = DistanceMeters(ctx.Data, beacon) is { } meters
            ? $" {ctx.Units.Distance.Text(meters, 2)}{ctx.Units.Distance.Symbol}"
            : beacon.Latitude is null || beacon.Longitude is null ? ", no position yet" : "";

        return new AlarmInfo(
            RuleId: Id,
            Title: AisSart.BeaconText(AisSart.CategoryFromAny(beacon.Mmsi, beacon.Context)),
            Message: $"{name}{distance}",
            Severity: AlarmSeverity.Danger,
            TargetKey: beacon.Context,
            TargetLabel: name,
            Snoozeable: false,                   // life-safety: no snooze
            TimeToEventMinutes: 0);              // a beacon is live, not pending
    }

    /// <summary>Great-circle distance, short way round the dateline: a
    /// beacon on a Pacific passage must not read as half the globe away. Null
    /// when either side lacks a position, or the own one is not live: it would be
    /// the distance from where the boat was.</summary>
    private static double? DistanceMeters(NavigationData own, AisVessel v)
        => !own.IsPositionStale && own.Latitude is double ownLat && own.Longitude is double ownLon
            && v.Latitude is double vLat && v.Longitude is double vLon
            ? GeoMath.HaversineMeters(ownLat, ownLon, vLat, vLon)
            : null;
}
