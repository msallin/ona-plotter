using OnaPlotter.Engine.Map.Geometry;
using OnaPlotter.Models;

namespace OnaPlotter.Services.Alarms;

/// <summary>
/// HAZARD: fires while own-ship is inside any region whose
/// <see cref="SignalkRegion.IsHazard"/> flag is true. Turns regions
/// from decorative shapes into real safety geometry - the helm draws
/// a polygon over a reef / no-go area / racing exclusion zone, ticks
/// "hazard", and a Danger banner appears whenever the boat enters it.
///
/// <para>Every hazardous region the boat is in is an alarm of its own: the
/// message names the region, and its id is the target key, so each is
/// dismissed alone.</para>
///
/// <para>Auto-clear: once the boat exits the region, the alarm
/// disappears on its own (no helm action required). That matches
/// every other geometry-driven rule (SHALLOW, CPA) and avoids
/// stranding a banner after the helm has already left the danger.</para>
/// </summary>
public sealed class HazardousRegionAlarmRule : IAlarmRule
{
    public AlarmRuleId Id => AlarmRuleId.Hazard;
    private const string Title = "HAZARD";
    public int Priority => AlarmPriorities.Hazard;
    public bool AutoClear => true;

    private readonly IRegionStore _regions;

    public HazardousRegionAlarmRule(IRegionStore regions) => _regions = regions;

    public IEnumerable<AlarmInfo> CheckMany(AlarmEvaluationContext ctx)
    {
        var data = ctx.Data;
        if (data.Latitude is not double lat || data.Longitude is not double lon)
            yield break;
        // Inside / outside is meaningless on a frozen fix; POSITION LOST
        // covers it.
        if (data.IsPositionFixLost) yield break;

        // Iterate the snapshot directly; the store hands back a
        // read-only reference that's safe to walk without copying.
        // No allocations on the hot path beyond the yielded
        // AlarmInfo records (one per active hazard the boat sits in).
        foreach (var region in _regions.Regions)
        {
            if (!region.IsHazard) continue;
            if (!IsInside(region, lat, lon)) continue;

            string label = !string.IsNullOrWhiteSpace(region.Name) ? region.Name!
                : !string.IsNullOrWhiteSpace(region.Id) ? region.Id
                : "(unnamed hazard)";
            string targetKey = string.IsNullOrEmpty(region.Id) ? label : region.Id;

            yield return new AlarmInfo(
                RuleId: Id,
                Title: Title,
                Message: $"Inside {label}",
                Severity: AlarmSeverity.Danger,
                TargetKey: targetKey,
                TargetLabel: label,
                TimeToEventMinutes: null);
        }
    }

    /// <summary>True when the (lat, lon) sits inside any of the
    /// region's outer rings. Region rings come pre-extracted as
    /// <c>[lat, lon]</c> arrays from
    /// <see cref="RegionRing.ExtractOuterRings"/>;
    /// a multi-polygon region returns true if any of its outer rings
    /// contains the point, each read as the chart draws it, over the
    /// antimeridian too (<see cref="RegionRing"/>). Holes are not modelled
    /// (consistent with the rest of the region pipeline).</summary>
    private static bool IsInside(SignalkRegion region, double lat, double lon)
    {
        foreach (var ring in region.OuterRings)
        {
            if (RegionRing.Contains(ring, lat, lon)) return true;
        }
        return false;
    }

    /// <summary>Per-region notification path so cross-plotter
    /// publishes don't collapse all hazards to one channel.</summary>
    public string? GetPublishPath(AlarmInfo alarm)
    {
        if (string.IsNullOrEmpty(alarm.TargetKey)) return null;
        return NotificationPaths.ForTarget("notifications.security.hazard", alarm.TargetKey);
    }
}
