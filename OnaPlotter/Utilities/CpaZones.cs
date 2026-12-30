namespace OnaPlotter.Utilities;

/// <summary>The helm's sailing-area choice for the CPA alarm. Persisted
/// as its lower-case name (<c>cpaSailingArea.v1</c>).</summary>
/// <remarks>When adding an area: 1. the value here, 2. its zones in
/// <see cref="CpaZones.ForArea"/> and <see cref="CpaZones.PresetNumbers"/>,
/// 3. its label in <c>CpaAlarmCard.razor</c>.</remarks>
public enum CpaSailingArea
{
    Harbour,
    Coastal,
    Offshore,
    Custom,
}

/// <summary>
/// The two time-limited CPA tiers (warning, alarm) plus the passing
/// distance, and the judgement of one <see cref="Cpa.Passage"/> against
/// them with hysteresis. Pure; the per-target level it holds lives in
/// <c>CpaThreatEvaluator</c>.
/// <para>A target raises a tier when either:</para>
/// <list type="bullet">
/// <item>its closest approach comes within the passing distance (capped at
/// the tier's distance) inside the tier's time, whichever side it passes:
/// head-on, overtaking, crossing behind;</item>
/// <item>it crosses own course line ahead of the bow within the tier's
/// distance and time (<see cref="Cpa.BowCrossing"/>).</item>
/// </list>
/// <para>Each tier has its own passing distance: on harbour limits the
/// alarm's is harbour-tight while the warning keeps the sailing area's.</para>
/// <para>A stopped own ship has no bow and no course line: nothing
/// crosses ahead, so a tier is raised by the closest approach alone,
/// within the tier's passing distance; the warning also takes any approach
/// within the warning distance. <c>CpaLimitSelector.ZonesFor</c> sets the
/// passing distances for a stopped, drifting or anchored own ship.</para>
/// <para>A raised tier holds until the target leaves the tier's limits
/// grown by <see cref="ReleaseFactor"/>, or the closest approach is more
/// than <see cref="ReleaseAfterCpaS"/> behind. A crossing that flips from
/// ahead to astern with COG noise holds the tier but never raises it.</para>
/// </summary>
public static class CpaZones
{
    /// <summary>Limits of one tier: a target within <see cref="CpaM"/>
    /// metres within <see cref="TcpaS"/> seconds.</summary>
    public readonly record struct Zone(double CpaM, double TcpaS);

    /// <summary>Both tiers plus their passing distances (metres): the
    /// closest approach at which a boat passing on any side still raises
    /// the tier.</summary>
    /// <param name="Warn">Warning tier.</param>
    /// <param name="Alarm">Alarm tier.</param>
    /// <param name="PassingM">Passing distance of the alarm tier (the
    /// sailing area's passing distance).</param>
    /// <param name="WarnPassingM">Passing distance of the warning tier.</param>
    public readonly record struct ZoneSet(Zone Warn, Zone Alarm, double PassingM, double WarnPassingM)
    {
        /// <summary>A set whose two tiers share one passing distance.</summary>
        public ZoneSet(Zone warn, Zone alarm, double passingM) : this(warn, alarm, passingM, passingM) { }

        /// <summary>This set with every alarm distance and the warning
        /// distance capped at <paramref name="limit"/>'s; times and the
        /// warning's passing distance unchanged. Used when own ship
        /// overtakes a slower boat: a deliberate close pass, so only
        /// harbour distances sound the alarm, while a boat passing within
        /// the sailing area's passing distance still warns.</summary>
        public ZoneSet CapTo(in ZoneSet limit) => new(
            Warn with { CpaM = Math.Min(Warn.CpaM, limit.Warn.CpaM) },
            Alarm with { CpaM = Math.Min(Alarm.CpaM, limit.Alarm.CpaM) },
            Math.Min(PassingM, limit.PassingM),
            WarnPassingM);
    }

    /// <summary>Marina, harbour, mooring field: warn 100 m / 5 min, alarm
    /// 50 m / 2 min, passing 15 m.</summary>
    public static readonly ZoneSet Harbour = new(new Zone(100, 5 * 60), new Zone(50, 2 * 60), 15);

    /// <summary>Along the coast (default): warn 0.5 nm / 12 min, alarm
    /// 0.25 nm / 6 min, passing 50 m.</summary>
    public static readonly ZoneSet Coastal = new(
        new Zone(0.5 * Unit.MetersPerNm, 12 * 60), new Zone(0.25 * Unit.MetersPerNm, 6 * 60), 50);

    /// <summary>Open water: warn 1 nm / 20 min, alarm 0.5 nm / 10 min,
    /// passing 100 m.</summary>
    public static readonly ZoneSet Offshore = new(
        new Zone(1.0 * Unit.MetersPerNm, 20 * 60), new Zone(0.5 * Unit.MetersPerNm, 10 * 60), 100);

    /// <summary>Passing distance of a helm-entered set.</summary>
    public const double CustomPassingM = 50;

    /// <summary>Smallest distance a custom tier may have (nm): a corrupted
    /// or zero value must leave the alarm working, very strictly, rather
    /// than dark.</summary>
    public const double MinCpaNm = 0.01;

    /// <summary>Smallest time a custom tier may have (minutes).</summary>
    public const double MinTcpaMin = 1.0;

    /// <summary>
    /// A helm-entered set. Non-finite or too-small values take the floors
    /// (<see cref="MinCpaNm"/>, <see cref="MinTcpaMin"/>), and the warning
    /// tier is widened to at least the alarm tier on both axes so an alarm
    /// never fires on a boat that was never a warning.
    /// </summary>
    public static ZoneSet Custom(double warnNm, double warnMin, double alarmNm, double alarmMin)
    {
        double aNm = Floor(alarmNm, MinCpaNm), aMin = Floor(alarmMin, MinTcpaMin);
        double wNm = Math.Max(Floor(warnNm, MinCpaNm), aNm), wMin = Math.Max(Floor(warnMin, MinTcpaMin), aMin);
        return new ZoneSet(
            new Zone(Unit.NauticalMiles.ToSi(wNm), wMin * 60),
            new Zone(Unit.NauticalMiles.ToSi(aNm), aMin * 60),
            CustomPassingM);
    }

    /// <summary>The four numbers a preset writes into the settings
    /// (warning nm / min, alarm nm / min), as shown on the Settings card.
    /// Null for <see cref="CpaSailingArea.Custom"/>.</summary>
    public static (double WarnNm, double WarnMin, double AlarmNm, double AlarmMin)? PresetNumbers(CpaSailingArea area)
    {
        if (area == CpaSailingArea.Custom) return null;
        var z = ForArea(area, 0, 0, 0, 0);
        return (Unit.NauticalMiles.FromSi(z.Warn.CpaM), z.Warn.TcpaS / 60, Unit.NauticalMiles.FromSi(z.Alarm.CpaM), z.Alarm.TcpaS / 60);
    }

    /// <summary>The zones for <paramref name="area"/>; the four numbers
    /// count only for <see cref="CpaSailingArea.Custom"/> (a preset keeps
    /// its exact metres and passing distance).</summary>
    public static ZoneSet ForArea(CpaSailingArea area, double warnNm, double warnMin, double alarmNm, double alarmMin)
        => area switch
        {
            CpaSailingArea.Harbour => Harbour,
            CpaSailingArea.Coastal => Coastal,
            CpaSailingArea.Offshore => Offshore,
            CpaSailingArea.Custom => Custom(warnNm, warnMin, alarmNm, alarmMin),
            _ => throw new ArgumentOutOfRangeException(nameof(area), area, null),
        };

    private static double Floor(double v, double min) => double.IsFinite(v) && v > min ? v : min;

    /// <summary>A raised tier holds until the target is beyond its limits
    /// times this, on distance and on time.</summary>
    public const double ReleaseFactor = 1.2;

    /// <summary>A raised tier holds this long (seconds) after the closest
    /// approach, so the banner doesn't drop while the boat is still
    /// alongside.</summary>
    public const double ReleaseAfterCpaS = 30;

    /// <summary>
    /// The tier for <paramref name="p"/> given the tier the target is in
    /// now (<paramref name="current"/>): the higher of what it raises
    /// fresh and what <paramref name="current"/> still holds.
    /// </summary>
    public static Cpa.Threat Assess(in ZoneSet zones, in Cpa.Passage p, Cpa.Threat current)
    {
        var raised = Level(zones, p, raising: true);
        if (current == Cpa.Threat.None || raised >= current) return raised;
        var held = Level(zones, p, raising: false);
        var kept = held < current ? held : current;
        return kept > raised ? kept : raised;
    }

    private static Cpa.Threat Level(in ZoneSet z, in Cpa.Passage p, bool raising)
    {
        double cpaM = Unit.NauticalMiles.ToSi(p.CpaNm);
        double tcpaS = p.TcpaMin * 60;
        if (!double.IsFinite(cpaM) || !double.IsFinite(tcpaS)) return Cpa.Threat.None;
        // Raising needs the approach still ahead in time; holding lasts a
        // little past it.
        if (tcpaS < (raising ? 0 : -ReleaseAfterCpaS)) return Cpa.Threat.None;
        double f = raising ? 1.0 : ReleaseFactor;
        if (InZone(z.Alarm, z.PassingM, p, cpaM, tcpaS, f, raising, warnTier: false)) return Cpa.Threat.Alarm;
        if (InZone(z.Warn, z.WarnPassingM, p, cpaM, tcpaS, f, raising, warnTier: true)) return Cpa.Threat.Warn;
        return Cpa.Threat.None;
    }

    private static bool InZone(in Zone zone, double passingM, in Cpa.Passage p,
        double cpaM, double tcpaS, double f, bool raising, bool warnTier)
    {
        double distM = zone.CpaM * f, timeS = zone.TcpaS * f;
        // Passing close on any side.
        if (cpaM <= Math.Min(zone.CpaM, passingM) * f && tcpaS <= timeS) return true;
        // Stopped: no bow to cross; any approach within the warning
        // distance warns.
        if (p.OwnStationary) return warnTier && cpaM <= distM && tcpaS <= timeS;
        if (p.Bow is not { } bow) return false;
        // Crossing ahead raises; an astern crossing (COG noise flips a
        // near-bow crossing to astern and back) only holds.
        bool sideOk = raising
            ? bow.DistanceM > 0 && bow.TimeS >= 0
            : bow.TimeS >= -ReleaseAfterCpaS;
        return sideOk && Math.Abs(bow.DistanceM) <= distM && bow.TimeS <= timeS;
    }
}
