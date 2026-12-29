namespace OnaPlotter.Utilities;

/// <summary>Which zone set judges a target.</summary>
public enum CpaLimitSet
{
    /// <summary>The helm's chosen sailing area.</summary>
    Normal,
    /// <summary>Harbour limits: slow or stopped boats, moored hulls, own
    /// ship stopped or at anchor.</summary>
    Slow,
    /// <summary>The chosen area capped to harbour distances: own ship
    /// overtaking a slower boat, a deliberate close pass.</summary>
    Cut,
}

/// <summary>
/// Picks the zone set (<see cref="CpaLimitSet"/>) for one target, so
/// harbour traffic and anchorages get harbour limits without the helm
/// switching presets. Pure; the per-target memory it needs
/// (<c>wasSlow</c>, <c>wasOvertaken</c>) is held by
/// <c>CpaThreatEvaluator</c>.
/// <para>Never downgrades a threat it can't vouch for: a target not
/// under command, restricted or aground keeps the chosen limits, and a
/// target making <see cref="FastTargetMs"/> or more toward a stopped own
/// ship keeps them too.</para>
/// </summary>
public static class CpaLimitSelector
{
    /// <summary>Both boats below this (m/s, 3 kn) is manoeuvring speed in a
    /// harbour or mooring field.</summary>
    public const double SlowSpeedMs = 1.543;

    /// <summary>Below this (m/s, 0.5 kn) a boat is stopped.</summary>
    public const double StoppedMs = Cpa.StationaryMs;

    /// <summary>A target at or above this (m/s, 6 kn) keeps the chosen
    /// limits even when own ship is stopped: a ferry bearing down on an
    /// anchored yacht is no harbour manoeuvre.</summary>
    public const double FastTargetMs = 3.09;

    /// <summary>Once in the slow set, a boat leaves it only above
    /// <see cref="SlowSpeedMs"/> plus this, so a speed hovering at 3 kn
    /// doesn't flip the limits every report.</summary>
    public const double SlowReleaseMarginMs = 0.25;

    /// <summary>Both boats must stay under 3 kn this long before the slow
    /// set applies on speed alone, so a crossing that slows from 3.2 to
    /// 2.9 kn doesn't swap to harbour limits (and lose its alarm) in one
    /// report.</summary>
    public static readonly TimeSpan SlowDwell = TimeSpan.FromSeconds(30);

    /// <summary>Own ship with the anchor alarm armed counts as anchored only
    /// below this (m/s, 1 kn): above it the boat is under way (anchor
    /// alarm left on, or dragging) and is judged as such.</summary>
    public const double AnchoredMaxSogMs = 0.514;

    /// <summary>Smallest passing distance (m) around a stopped or anchored
    /// own ship: it can't get out of the way.</summary>
    public const double StoppedMinPassingM = 50;

    /// <summary>Own ship overtaking: a target within this range (m).</summary>
    public const double OvertakeRangeM = Format.MetersPerNm;

    /// <summary>cos(112.5 deg): own ship is more than 22.5 deg abaft the
    /// target's beam (COLREGS rule 13's overtaking sector).</summary>
    private static readonly double AbaftBeamCos = Math.Cos(112.5 * GeoMath.DegToRad);

    /// <summary>Everything the choice depends on for one target.</summary>
    /// <param name="OwnSogMs">Own speed over ground.</param>
    /// <param name="OwnAnchored">The anchor alarm has a drop point set and
    /// own ship makes under <see cref="AnchoredMaxSogMs"/>.</param>
    /// <param name="TargetSogMs">Target speed over ground.</param>
    /// <param name="TargetMoored">Moored per <c>MooredVesselTracker</c>.</param>
    /// <param name="TargetRestricted">Not under command, restricted in
    /// ability to manoeuvre, or aground.</param>
    /// <param name="Overtaken">Own ship is overtaking the target
    /// (<see cref="IsOvertaken"/>).</param>
    /// <param name="WasSlow">The target was in the slow set last time.</param>
    /// <param name="BothSlowFor">How long both boats have been under 3 kn
    /// (<see cref="BothSlow"/>) without a break.</param>
    public readonly record struct Inputs(
        double OwnSogMs, bool OwnAnchored,
        double TargetSogMs, bool TargetMoored, bool TargetRestricted,
        bool Overtaken, bool WasSlow, TimeSpan BothSlowFor);

    /// <summary>Own ship is stopped: anchored, or below
    /// <see cref="StoppedMs"/> (an unknown speed counts as stopped).</summary>
    public static bool OwnStopped(double ownSogMs, bool ownAnchored)
        => ownAnchored || !(ownSogMs >= StoppedMs);

    /// <summary>Both boats under 3 kn (3 kn + 0.25 m/s once in the slow
    /// set). The evaluator times how long this holds.</summary>
    public static bool BothSlow(double ownSogMs, double targetSogMs, bool wasSlow)
    {
        double slow = wasSlow ? SlowSpeedMs + SlowReleaseMarginMs : SlowSpeedMs;
        return ownSogMs < slow && targetSogMs < slow;
    }

    /// <summary>The set for one target. Order: restricted keeps the chosen
    /// limits; a fast target toward a stopped own ship too; then the slow
    /// set (own stopped or at anchor, both under 3 kn for
    /// <see cref="SlowDwell"/>, target stopped or moored); then the cut
    /// set while overtaking.</summary>
    public static CpaLimitSet Select(in Inputs i)
    {
        if (i.TargetRestricted) return CpaLimitSet.Normal;
        bool ownStopped = OwnStopped(i.OwnSogMs, i.OwnAnchored);
        if (ownStopped && i.TargetSogMs >= FastTargetMs) return CpaLimitSet.Normal;
        bool bothSlow = BothSlow(i.OwnSogMs, i.TargetSogMs, i.WasSlow)
            && (i.WasSlow || i.BothSlowFor >= SlowDwell);
        if (ownStopped || bothSlow || i.TargetSogMs < StoppedMs || i.TargetMoored)
            return CpaLimitSet.Slow;
        return i.Overtaken ? CpaLimitSet.Cut : CpaLimitSet.Normal;
    }

    /// <summary>
    /// True when own ship is overtaking the target: own speed along the
    /// target's course exceeds the target's, and own ship is within
    /// <see cref="OvertakeRangeM"/> and more than 22.5 deg abaft the
    /// target's beam. Once overtaking (<paramref name="wasOvertaken"/>)
    /// the bearing no longer matters, so drawing abeam doesn't end it
    /// mid-pass.
    /// </summary>
    /// <param name="own">Own ship (velocity in m/s, x east, y north).</param>
    /// <param name="targetEastM">Target east of own ship, m.</param>
    /// <param name="targetNorthM">Target north of own ship, m.</param>
    /// <param name="targetCogRad">Target COG, radians true.</param>
    /// <param name="targetSogMs">Target SOG, m/s.</param>
    /// <param name="wasOvertaken">Overtaking last time.</param>
    public static bool IsOvertaken(in Cpa.OwnSnapshot own, double targetEastM, double targetNorthM,
        double targetCogRad, double targetSogMs, bool wasOvertaken)
    {
        if (!(targetSogMs >= StoppedMs) || !double.IsFinite(targetCogRad)) return false;
        double range = Math.Sqrt(targetEastM * targetEastM + targetNorthM * targetNorthM);
        if (!(range <= OvertakeRangeM)) return false;
        double tx = Math.Sin(targetCogRad), ty = Math.Cos(targetCogRad);
        if (!(own.Vx * tx + own.Vy * ty > targetSogMs)) return false;
        if (wasOvertaken) return true;
        if (range == 0) return false;
        // Own ship seen from the target, against the target's heading.
        double cos = (-targetEastM * tx - targetNorthM * ty) / range;
        return cos < AbaftBeamCos;
    }

    /// <summary>
    /// The zones for <paramref name="set"/>: the chosen ones, harbour
    /// limits, or the chosen ones capped to harbour distances. On harbour
    /// and cut limits the warning keeps the chosen passing distance; only
    /// the alarm's is harbour-tight.
    /// <para>A stopped own ship can't get out of the way:</para>
    /// <list type="bullet">
    /// <item>both passing distances are at least
    /// <see cref="StoppedMinPassingM"/>;</item>
    /// <item>drifting (stopped, not anchored) on the chosen limits, the
    /// alarm's passing distance is the alarm distance itself: a ship
    /// passing 100 m off a boat that can't manoeuvre sounds;</item>
    /// <item>at anchor the swing circle is the measure: the passing
    /// distances, and with them the alarm, grow to the anchor alarm's
    /// radius (never past the chosen warning distance, so a mistyped 2 km
    /// radius doesn't alarm on the whole anchorage); on harbour limits the
    /// warning shrinks onto the same circle, a boat passing outside it is
    /// no news in an anchorage.</item>
    /// </list>
    /// </summary>
    /// <param name="set">The set <see cref="Select"/> picked.</param>
    /// <param name="chosen">The helm's sailing-area zones.</param>
    /// <param name="ownStopped"><see cref="OwnStopped"/>.</param>
    /// <param name="anchored">Own ship at anchor (armed, under 1 kn).</param>
    /// <param name="anchorRadiusM">The anchor alarm's swing radius, m;
    /// null until the plugin publishes one.</param>
    public static CpaZones.ZoneSet ZonesFor(CpaLimitSet set, in CpaZones.ZoneSet chosen,
        bool ownStopped = false, bool anchored = false, double? anchorRadiusM = null)
    {
        var zones = set switch
        {
            CpaLimitSet.Normal => chosen,
            CpaLimitSet.Slow => CpaZones.Harbour with
            {
                WarnPassingM = Math.Max(CpaZones.Harbour.WarnPassingM, chosen.WarnPassingM),
            },
            CpaLimitSet.Cut => chosen.CapTo(CpaZones.Harbour),
            _ => throw new ArgumentOutOfRangeException(nameof(set), set, null),
        };
        if (anchored)
        {
            double swing = anchorRadiusM is double r && double.IsFinite(r) ? r : 0;
            double circle = Math.Max(StoppedMinPassingM, Math.Min(swing, chosen.Warn.CpaM));
            double passing = Math.Max(zones.PassingM, circle);
            var alarm = zones.Alarm with { CpaM = Math.Max(zones.Alarm.CpaM, passing) };
            return set == CpaLimitSet.Slow
                ? new CpaZones.ZoneSet(zones.Warn with { CpaM = alarm.CpaM }, alarm, passing, passing)
                : new CpaZones.ZoneSet(zones.Warn with { CpaM = Math.Max(zones.Warn.CpaM, alarm.CpaM) }, alarm,
                    passing, Math.Max(zones.WarnPassingM, passing));
        }
        if (ownStopped)
        {
            double alarmPassing = set == CpaLimitSet.Normal
                ? Math.Max(zones.PassingM, zones.Alarm.CpaM)
                : Math.Max(zones.PassingM, StoppedMinPassingM);
            var alarm = zones.Alarm with { CpaM = Math.Max(zones.Alarm.CpaM, alarmPassing) };
            return new CpaZones.ZoneSet(zones.Warn with { CpaM = Math.Max(zones.Warn.CpaM, alarm.CpaM) }, alarm,
                alarmPassing, Math.Max(zones.WarnPassingM, StoppedMinPassingM));
        }
        return zones;
    }
}
